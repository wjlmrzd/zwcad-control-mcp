using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;
using CadApplication = ZwSoft.ZwCAD.ApplicationServices.Application;

namespace Zwcad.ControlMcp.Plugin.Tools;

internal static class AnnotationTools
{
    public static Dictionary<string, object?> CreateDimensionsBatch(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var items = args.GetObjectList("dimensions");
        if (items.Count == 0)
        {
            throw new ToolException(
                "invalid_arguments",
                "'dimensions' must be a non-empty array.");
        }

        var defaultStyle = args.GetString("dim_style");
        var defaultReference = args.GetString("reference_dim_handle");
        var db = document.Database;
        var created = new List<Dictionary<string, object?>>();
        using (var transaction = db.TransactionManager.StartTransaction())
        {
            var modelSpace = dryRun
                ? null
                : (BlockTableRecord)transaction.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
            foreach (var item in items)
            {
                var type = (item.GetString("type", "linear") ?? "linear").ToLowerInvariant();
                var layer = item.GetString("layer", "0") ?? "0";
                context.EnsureLayerWritable(layer);

                if (type == "angular")
                {
                    throw new ToolException(
                        "unsupported_type",
                        "Angular dimension creation is not exposed by this ZWCAD .NET build; " +
                        "use RotatedDimension/AlignedDimension or run_lisp.");
                }

                if (dryRun)
                {
                    if (type == "continue")
                    {
                        var continuePoints = item.GetPointList("points");
                        for (var index = 0; index < continuePoints.Count; index++)
                        {
                            created.Add(new Dictionary<string, object?>
                            {
                                ["type"] = "linear",
                                ["layer"] = layer,
                                ["status"] = "would_create"
                            });
                        }
                    }
                    else
                    {
                        created.Add(new Dictionary<string, object?>
                        {
                            ["type"] = type,
                            ["layer"] = layer,
                            ["status"] = "would_create"
                        });
                    }

                    continue;
                }

                var styleName = item.GetString("dim_style", defaultStyle);
                var referenceHandle = item.GetString("reference_dim_handle", defaultReference);
                context.EnsureLayer(db, transaction, layer);
                if (type == "continue")
                {
                    var points = item.GetPointList("points");
                    if (points.Count < 2)
                    {
                        throw new ToolException(
                            "invalid_arguments",
                            "'points' must contain at least two stations for continue dimensions.");
                    }

                    var basePoint = item.GetPoint("base_p1");
                    var start = basePoint != null ? DrawingTools.ToPoint3d(basePoint) : DrawingTools.ToPoint3d(points[0]);
                    var dimLinePoint = DrawingTools.ToPoint3d(item.RequirePoint("dim_line_point"));
                    for (var index = 0; index < points.Count; index++)
                    {
                        var p2 = DrawingTools.ToPoint3d(points[index]);
                        var dim = new RotatedDimension
                        {
                            Layer = layer,
                            XLine1Point = start,
                            XLine2Point = p2,
                            DimLinePoint = dimLinePoint,
                            Rotation = SegmentAngle(start, p2)
                        };
                        ApplyDimensionOverrides(db, transaction, dim, item, styleName, referenceHandle);
                        modelSpace!.AppendEntity(dim);
                        transaction.AddNewlyCreatedDBObject(dim, true);
                        created.Add(Result(dim));
                        start = p2;
                    }

                    continue;
                }

                if (type == "mleader")
                {
                    var mleader = BuildMLeader(db, transaction, item, layer);
                    modelSpace!.AppendEntity(mleader);
                    transaction.AddNewlyCreatedDBObject(mleader, true);
                    created.Add(Result(mleader));
                    continue;
                }

                Dimension dimension;
                switch (type)
                {
                    case "linear":
                    {
                        var rotated = new RotatedDimension
                        {
                            XLine1Point = DrawingTools.ToPoint3d(item.RequirePoint("p1")),
                            XLine2Point = DrawingTools.ToPoint3d(item.RequirePoint("p2")),
                            DimLinePoint = DrawingTools.ToPoint3d(item.RequirePoint("dim_line_point")),
                            Rotation = item.GetDouble("rotation_deg", 0) * Math.PI / 180.0
                        };
                        dimension = rotated;
                        break;
                    }
                    case "aligned":
                    {
                        var aligned = new AlignedDimension
                        {
                            XLine1Point = DrawingTools.ToPoint3d(item.RequirePoint("p1")),
                            XLine2Point = DrawingTools.ToPoint3d(item.RequirePoint("p2")),
                            DimLinePoint = DrawingTools.ToPoint3d(item.RequirePoint("dim_line_point"))
                        };
                        dimension = aligned;
                        break;
                    }
                    case "radius":
                    case "diameter":
                    {
                        var center = DrawingTools.ToPoint3d(item.RequirePoint("center"));
                        var chord = item.GetPoint("point_on_circle");
                        var chordPoint = chord != null
                            ? DrawingTools.ToPoint3d(chord)
                            : new Point3d(
                                center.X + item.GetDouble("radius"),
                                center.Y,
                                center.Z);
                        if (type == "radius")
                        {
                            var radial = new RadialDimension
                            {
                                Center = center,
                                ChordPoint = chordPoint,
                                LeaderLength = item.GetDouble("leader_length", 5.0)
                            };
                            dimension = radial;
                        }
                        else
                        {
                            var farPoint = item.GetPoint("far_point");
                            var diametric = new DiametricDimension
                            {
                                ChordPoint = chordPoint,
                                FarChordPoint = farPoint != null
                                    ? DrawingTools.ToPoint3d(farPoint)
                                    : new Point3d(
                                        2 * center.X - chordPoint.X,
                                        2 * center.Y - chordPoint.Y,
                                        center.Z),
                                LeaderLength = item.GetDouble("leader_length", 5.0)
                            };
                            dimension = diametric;
                        }

                        break;
                    }
                    default:
                        throw new ToolException(
                            "invalid_arguments",
                            $"Unsupported dimension type '{type}'.");
                }

                dimension.Layer = layer;
                ApplyDimensionOverrides(db, transaction, dimension, item, styleName, referenceHandle);
                modelSpace!.AppendEntity(dimension);
                transaction.AddNewlyCreatedDBObject(dimension, true);
                created.Add(Result(dimension));
            }

            if (!dryRun)
            {
                transaction.Commit();
            }
        }

        return new Dictionary<string, object?>
        {
            ["kind"] = "operation_result",
            ["operation"] = "create_dimensions_batch",
            ["status"] = "completed",
            ["dry_run"] = dryRun,
            ["count"] = created.Count,
            ["created"] = created
        };
    }

    private static double SegmentAngle(Point3d start, Point3d end) =>
        Math.Atan2(end.Y - start.Y, end.X - start.X);

    private static void ApplyDimensionOverrides(
        Database database,
        Transaction transaction,
        Dimension dimension,
        JsonArgs item,
        string? styleName,
        string? referenceHandle)
    {
        if (!string.IsNullOrWhiteSpace(referenceHandle) && dimension != null)
        {
            try
            {
                var referenceId = ToolContext.ResolveHandle(database, referenceHandle!);
                var reference = transaction.GetObject(referenceId, OpenMode.ForRead, false) as Dimension;
                if (reference != null)
                {
                    dimension.SetDimstyleData(reference.DimstyleData);
                }
            }
            catch
            {
                // Fall back to explicit style name.
            }
        }

        if (!string.IsNullOrWhiteSpace(styleName) && dimension != null)
        {
            try
            {
                var styleTable = (DimStyleTable)transaction.GetObject(
                    database.DimStyleTableId,
                    OpenMode.ForRead);
                if (styleTable.Has(styleName!))
                {
                    dimension.DimensionStyleName = styleName;
                }
                else
                {
                    throw new ToolException(
                        "dim_style_missing",
                        $"DimStyle '{styleName}' does not exist.");
                }
            }
            catch (ToolException)
            {
                throw;
            }
            catch
            {
                // Ignore style lookup failures when using reference handle.
            }
        }

        var textOverride = item.GetString("text_override");
        if (textOverride != null && dimension != null)
        {
            dimension.DimensionText = textOverride;
        }
    }

    private static MLeader BuildMLeader(
        Database database,
        Transaction transaction,
        JsonArgs item,
        string layer)
    {
        var textPoint = DrawingTools.ToPoint3d(item.RequirePoint("text_point"));
        var arrowPoint = DrawingTools.ToPoint3d(item.RequirePoint("arrow_point"));
        var text = item.GetString("text", string.Empty) ?? string.Empty;
        var height = item.GetDouble("text_height", 3.5);
        var mleader = new MLeader();
        mleader.Layer = layer;
        mleader.ContentType = ContentType.MTextContent;
        var mtext = new MText
        {
            Contents = text,
            TextHeight = height,
            Width = item.GetDouble("width", 80)
        };
        mleader.MText = mtext;
        int leaderIndex = mleader.AddLeader();
        int lineIndex = mleader.AddLeaderLine(leaderIndex);
        mleader.AddFirstVertex(lineIndex, arrowPoint);
        mleader.AddLastVertex(lineIndex, textPoint);
        // Do NOT call PostMLeaderToDb here: on ZWCAD 2026 it immediately
        // registers the MLeader in the database outside the transaction
        // (causing eAlreadyInDb on AppendEntity and leaking entities on
        // rollback). The caller appends it through the model space and marks
        // it newly created inside the transaction instead.
        return mleader;
    }

    private static Dictionary<string, object?> Result(Entity entity) =>
        new Dictionary<string, object?>
        {
            ["handle"] = entity.Handle.ToString(),
            ["type"] = entity.GetRXClass().DxfName,
            ["layer"] = entity.Layer
        };

    public static Dictionary<string, object?> CreateRichMText(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var db = document.Database;
        var layer = args.GetString("layer", "0") ?? "0";
        context.EnsureLayerWritable(layer);
        var position = args.RequirePoint("position");
        var height = args.GetDouble("text_height", 3.5);
        var width = args.GetDouble("width", 100);
        var rotation = args.GetDouble("rotation_deg", 0) * Math.PI / 180.0;
        var styleName = args.GetString("text_style");
        var segments = args.GetObjectList("segments");
        var missingFonts = new List<string>();
        string contents;
        if (args.Has("raw_contents"))
        {
            contents = args.GetString("raw_contents", string.Empty) ?? string.Empty;
        }
        else if (args.Has("contents"))
        {
            contents = args.GetString("contents", string.Empty) ?? string.Empty;
        }
        else
        {
            if (segments.Count == 0)
            {
                throw new ToolException(
                    "invalid_arguments",
                    "Provide 'segments', 'contents' or 'raw_contents'.");
            }

            var builder = new StringBuilder();
            foreach (var segment in segments)
            {
                builder.Append(BuildSegment(segment, db, missingFonts));
            }

            contents = builder.ToString();
        }

        if (dryRun)
        {
            return new Dictionary<string, object?>
            {
                ["kind"] = "operation_result",
                ["operation"] = "create_rich_mtext",
                ["status"] = "completed",
                ["dry_run"] = true,
                ["contents"] = contents,
                ["missing_fonts"] = missingFonts
            };
        }

        using (var transaction = db.TransactionManager.StartTransaction())
        {
            var modelSpace = (BlockTableRecord)transaction.GetObject(
                db.CurrentSpaceId,
                OpenMode.ForWrite);
            context.EnsureLayer(db, transaction, layer);
            if (!string.IsNullOrWhiteSpace(styleName))
            {
                var styleTable = (TextStyleTable)transaction.GetObject(
                    db.TextStyleTableId,
                    OpenMode.ForRead);
                if (!styleTable.Has(styleName!))
                {
                    throw new ToolException(
                        "text_style_missing",
                        $"TextStyle '{styleName}' does not exist.");
                }
            }

            var mtext = new MText
            {
                Layer = layer,
                Contents = contents,
                Location = DrawingTools.ToPoint3d(position),
                TextHeight = height,
                Width = width,
                Rotation = rotation
            };
            mtext.Attachment = ParseAttachment(
                args.GetString("attachment", "TopLeft") ?? "TopLeft");
            if (!string.IsNullOrWhiteSpace(styleName))
            {
                var styleTable = (TextStyleTable)transaction.GetObject(
                    db.TextStyleTableId,
                    OpenMode.ForRead);
                mtext.TextStyleId = styleTable[styleName!];
            }

            modelSpace.AppendEntity(mtext);
            transaction.AddNewlyCreatedDBObject(mtext, true);
            transaction.Commit();
            return new Dictionary<string, object?>
            {
                ["kind"] = "operation_result",
                ["operation"] = "create_rich_mtext",
                ["status"] = "completed",
                ["dry_run"] = false,
                ["handle"] = mtext.Handle.ToString(),
                ["type"] = mtext.GetRXClass().DxfName,
                ["contents"] = contents,
                ["missing_fonts"] = missingFonts
            };
        }
    }

    private static string BuildSegment(
        JsonArgs segment,
        Database database,
        List<string> missingFonts)
    {
        var text = segment.GetString("text", string.Empty) ?? string.Empty;
        var fontType = (segment.GetString("font_type", "ttf") ?? "ttf").ToLowerInvariant();
        var fontName = segment.GetString("font_name", string.Empty) ?? string.Empty;
        var numericScale = segment.GetDouble("height_scale", 1.0);
        var scale = numericScale.ToString("0.###", CultureInfo.InvariantCulture);
        var heightCode = Math.Abs(numericScale - 1.0) < 1e-9 ? string.Empty : "\\H" + scale + "x;";
        if (string.IsNullOrWhiteSpace(fontName))
        {
            return heightCode + text;
        }

        if (!FontExists(fontType, fontName))
        {
            missingFonts.Add(fontName);
        }

        if (fontType == "shx")
        {
            return "{\\F" + fontName + ";" + heightCode + text + "}";
        }

        var bold = segment.GetBool("bold", false) ? 1 : 0;
        var italic = segment.GetBool("italic", false) ? 1 : 0;
        var charset = segment.GetInt("charset", 134);
        var pitch = segment.GetInt("pitch", 2);
        return "{\\f" + fontName + "|b" + bold + "|i" + italic + "|c" + charset + "|p" + pitch +
               ";" + heightCode + text + "}";
    }

    private static bool FontExists(string fontType, string fontName)
    {
        try
        {
            var directories = new List<string>();
            try
            {
                var cadDirectory = Path.GetDirectoryName(typeof(CadApplication).Assembly.Location);
                if (!string.IsNullOrWhiteSpace(cadDirectory))
                {
                    directories.Add(Path.Combine(cadDirectory!, "fonts"));
                }
            }
            catch
            {
                // Ignore CAD directory lookup failures.
            }

            directories.Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));

            if (fontType == "shx")
            {
                return directories.Any(directory =>
                    Directory.Exists(directory) &&
                    Directory.EnumerateFiles(directory)
                        .Any(path => string.Equals(
                            Path.GetFileName(path),
                            fontName,
                            StringComparison.OrdinalIgnoreCase)));
            }

            var normalized = fontName.Replace(" ", string.Empty).ToLowerInvariant();
            if (fontName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase))
            {
                return directories.Any(directory =>
                    Directory.Exists(directory) &&
                    File.Exists(Path.Combine(directory, fontName)));
            }

            return directories.Any(directory =>
                Directory.Exists(directory) &&
                Directory.EnumerateFiles(directory, "*.ttf")
                    .Select(path => Path.GetFileNameWithoutExtension(path).ToLowerInvariant())
                    .Any(name => name.Contains(normalized) || normalized.Contains(name)));
        }
        catch
        {
            return true;
        }
    }

    private static AttachmentPoint ParseAttachment(string value)
    {
        var normalized = value.Trim();
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TL"] = "TopLeft",
            ["TC"] = "TopCenter",
            ["TR"] = "TopRight",
            ["ML"] = "MiddleLeft",
            ["MC"] = "MiddleCenter",
            ["MR"] = "MiddleRight",
            ["BL"] = "BottomLeft",
            ["BC"] = "BottomCenter",
            ["BR"] = "BottomRight"
        };
        if (aliases.TryGetValue(normalized, out var mapped))
        {
            normalized = mapped;
        }

        return Enum.TryParse(normalized, true, out AttachmentPoint result)
            ? result
            : AttachmentPoint.TopLeft;
    }

    public static Dictionary<string, object?> CreateTable(
        Document document,
        JsonArgs args,
        ToolContext context)
    {
        context.RequireWritable();
        var dryRun = args.GetBool("dry_run", false);
        var rows = ParseRows(args);
        if (rows.Count == 0 || rows[0].Count == 0)
        {
            throw new ToolException(
                "invalid_arguments",
                "'rows' must be a non-empty 2D string array.");
        }

        var columnCount = rows.Max(row => row.Count);
        foreach (var row in rows)
        {
            while (row.Count < columnCount)
            {
                row.Add(string.Empty);
            }
        }

        var db = document.Database;
        var layer = args.GetString("layer", "0") ?? "0";
        var position = args.RequirePoint("position");
        var rowHeight = args.GetDouble("row_height", 6);
        var widths = args.GetDoubleList("column_widths");
        var uniformWidth = args.GetDouble("column_width", 25);
        var textHeight = args.GetNullableDouble("text_height");
        context.EnsureLayerWritable(layer);

        if (dryRun)
        {
            return new Dictionary<string, object?>
            {
                ["kind"] = "operation_result",
                ["operation"] = "create_table",
                ["status"] = "completed",
                ["dry_run"] = true,
                ["rows"] = rows.Count,
                ["columns"] = columnCount
            };
        }

        using (var transaction = db.TransactionManager.StartTransaction())
        {
            var modelSpace = (BlockTableRecord)transaction.GetObject(
                db.CurrentSpaceId,
                OpenMode.ForWrite);
            context.EnsureLayer(db, transaction, layer);
            var table = new Table
            {
                Layer = layer
            };
            table.NumRows = rows.Count;
            table.NumColumns = columnCount;
            for (var column = 0; column < columnCount; column++)
            {
                var width = widths.Count > column ? widths[column] : uniformWidth;
                table.SetColumnWidth(column, width);
            }

            for (var row = 0; row < rows.Count; row++)
            {
                table.SetRowHeight(row, rowHeight);
                for (var column = 0; column < columnCount; column++)
                {
                    table.SetTextString(row, column, rows[row][column]);
                    if (textHeight.HasValue)
                    {
                        table.SetTextHeight(row, column, textHeight.Value);
                    }
                }
            }

            table.Position = DrawingTools.ToPoint3d(position);
            modelSpace.AppendEntity(table);
            transaction.AddNewlyCreatedDBObject(table, true);
            transaction.Commit();
            return new Dictionary<string, object?>
            {
                ["kind"] = "operation_result",
                ["operation"] = "create_table",
                ["status"] = "completed",
                ["dry_run"] = false,
                ["handle"] = table.Handle.ToString(),
                ["type"] = table.GetRXClass().DxfName,
                ["rows"] = rows.Count,
                ["columns"] = columnCount
            };
        }
    }

    private static List<List<string>> ParseRows(JsonArgs args)
    {
        var result = new List<List<string>>();
        var raw = args.Raw("rows");
        if (!(raw is System.Collections.IEnumerable rowsRaw) || raw is string)
        {
            return result;
        }

        foreach (var rowValue in rowsRaw)
        {
            var row = new List<string>();
            if (rowValue is System.Collections.IEnumerable cells && !(rowValue is string))
            {
                foreach (var cell in cells)
                {
                    row.Add(Convert.ToString(cell, CultureInfo.InvariantCulture) ?? string.Empty);
                }
            }

            result.Add(row);
        }

        return result;
    }
}