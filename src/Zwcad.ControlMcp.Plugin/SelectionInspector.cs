using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Zwcad.ControlMcp.Contracts;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;
using CadApplication = ZwSoft.ZwCAD.ApplicationServices.Application;

namespace Zwcad.ControlMcp.Plugin;

internal sealed class SelectionInspector
{
    private readonly SelectionPdfPlotter _pdfPlotter;

    public SelectionInspector(string dataDirectory)
    {
        _pdfPlotter = new SelectionPdfPlotter(dataDirectory);
    }

    public CadResponse Inspect(
        CadRequest request,
        DocumentRecord documentRecord,
        SelectionRegistry selectionRegistry,
        IReadOnlyList<string>? capturedPreselectionHandles = null)
    {
        var document = documentRecord.Document;
        var editor = document.Editor;
        string[] handles;
        if (string.Equals(
                request.SelectionMode,
                "preselection",
                StringComparison.OrdinalIgnoreCase) &&
            capturedPreselectionHandles != null)
        {
            handles = capturedPreselectionHandles.ToArray();
            if (handles.Length == 0)
            {
                return new CadResponse
                {
                    RequestId = request.RequestId,
                    Status = "selection_failed",
                    Message = "No entities were preselected when the MCP request was dispatched."
                };
            }
        }
        else
        {
            SelectionAcquireResult selection;
            if (string.Equals(
                    request.SelectionMode,
                    "preselection",
                    StringComparison.OrdinalIgnoreCase))
            {
                selection = AcquirePreselection(editor);
            }
            else
            {
                using (var timeout = new SelectionPromptTimeout(
                           request.InteractionTimeoutMs))
                {
                    selection = AcquireSelection(editor, request);
                    if (timeout.IsExpired)
                    {
                        return new CadResponse
                        {
                            RequestId = request.RequestId,
                            Status = "timeout",
                            Message = "The ZWCAD selection prompt timed out and was cancelled."
                        };
                    }
                }
            }

            if (selection.Status == PromptStatus.Cancel)
            {
                return new CadResponse
                {
                    RequestId = request.RequestId,
                    Status = "cancelled_by_user",
                    Message = "The user cancelled the ZWCAD selection."
                };
            }

            if (selection.Status != PromptStatus.OK || selection.Selection == null)
            {
                return new CadResponse
                {
                    RequestId = request.RequestId,
                    Status = "selection_failed",
                    Message = $"Selection ended with status {selection.Status}."
                };
            }

            handles = selection.Selection
                .GetObjectIds()
                .Select(item => item.Handle.ToString())
                .ToArray();
        }

        var record = selectionRegistry.CreateOrUpdate(
            documentRecord,
            handles,
            request.SelectionLabel ?? request.Prompt,
            request.SelectionId);
        var resolution = selectionRegistry.Resolve(
            record.SelectionId!,
            documentRecord);
        var response = BuildResponse(
            request,
            documentRecord,
            resolution,
            request.SelectionMode ?? "user_choice",
            selectionRegistry);
        if (!string.IsNullOrWhiteSpace(response.ResultJson))
        {
            var snapshot = WireJson.Deserialize<SelectionSnapshot>(response.ResultJson!);
            selectionRegistry.SaveSnapshot(record.SelectionId!, snapshot);
        }

        return response;
    }

    public CadResponse InspectSaved(
        CadRequest request,
        DocumentRecord documentRecord,
        SelectionRegistry selectionRegistry)
    {
        if (string.IsNullOrWhiteSpace(request.SelectionId))
        {
            throw new InvalidOperationException("selection_id is required.");
        }

        var resolution = selectionRegistry.Resolve(
            request.SelectionId!,
            documentRecord);
        return BuildResponse(
            request,
            documentRecord,
            resolution,
            "saved",
            selectionRegistry);
    }

    public CadResponse Capture(
        CadRequest request,
        DocumentRecord documentRecord,
        SelectionResolution? savedSelection)
    {
        SelectionResolution? resolution = savedSelection;
        var source = (request.SelectionMode ?? "selection_id").ToLowerInvariant();
        Extents3d? regionBounds = null;
        if (source == "window")
        {
            using (var timeout = new SelectionPromptTimeout(request.InteractionTimeoutMs))
            {
                var editor = documentRecord.Document.Editor;
                var prompt = string.IsNullOrWhiteSpace(request.Prompt)
                    ? "请选择需要 AI 理解的区域"
                    : request.Prompt;
                var first = editor.GetPoint("\n" + prompt + "：指定第一个角点");
                if (first.Status == PromptStatus.Cancel)
                {
                    return CancelledCapture(
                        request,
                        "The ZWCAD capture window prompt was cancelled.");
                }

                if (first.Status != PromptStatus.OK)
                {
                    return FailedCapture(
                        request,
                        "capture_failed",
                        $"Capture first corner ended with status {first.Status}.");
                }

                var cornerOptions = new PromptCornerOptions(
                    "\n指定另一个角点",
                    first.Value);
                var second = editor.GetCorner(cornerOptions);
                if (timeout.IsExpired)
                {
                    return FailedCapture(
                        request,
                        "timeout",
                        "The ZWCAD capture window prompt timed out and was cancelled.");
                }

                if (second.Status == PromptStatus.Cancel)
                {
                    return CancelledCapture(
                        request,
                        "The ZWCAD capture window prompt was cancelled.");
                }

                if (second.Status != PromptStatus.OK)
                {
                    return FailedCapture(
                        request,
                        "capture_failed",
                        $"Capture second corner ended with status {second.Status}.");
                }

                // Use the raw two-corner region directly so long road
                // centerlines/pipelines crossing the window border are not
                // dropped by a SelectWindow crossing filter.
                regionBounds = new Extents3d(
                    new Point3d(
                        Math.Min(first.Value.X, second.Value.X),
                        Math.Min(first.Value.Y, second.Value.Y),
                        Math.Min(first.Value.Z, second.Value.Z)),
                    new Point3d(
                        Math.Max(first.Value.X, second.Value.X),
                        Math.Max(first.Value.Y, second.Value.Y),
                        Math.Max(first.Value.Z, second.Value.Z)));
            }
        }
        else if (source != "selection_id")
        {
            SelectionAcquireResult acquired;
            using (var timeout = new SelectionPromptTimeout(request.InteractionTimeoutMs))
            {
                acquired = AcquireSelection(documentRecord.Document.Editor, request);
            }

            if (acquired.Status == PromptStatus.Cancel)
            {
                return CancelledCapture(
                    request,
                    "The ZWCAD selection prompt was cancelled.");
            }

            if (acquired.Status != PromptStatus.OK || acquired.Selection == null)
            {
                return FailedCapture(
                    request,
                    "capture_failed",
                    $"Capture selection ended with status {acquired.Status}.");
            }

            var objectIds = acquired.Selection.GetObjectIds();
            var record = new SelectionRecord
            {
                SelectionId = string.Empty,
                DocumentId = documentRecord.DocumentId,
                Handles = objectIds.Select(item => item.Handle.ToString()).ToList()
            };
            resolution = new SelectionResolution(record, objectIds, Array.Empty<string>());
        }

        if (regionBounds == null && resolution == null)
        {
            throw new InvalidOperationException(
                "selection_id is required when capture source is selection_id.");
        }

        var bounds = regionBounds ??
                     GetBounds(documentRecord.Document, resolution!.ObjectIds);
        if (!bounds.HasValue)
        {
            return FailedCapture(
                request,
                "capture_failed",
                "No drawable entities were found for capture.");
        }

        var capture = _pdfPlotter.Plot(
            documentRecord.Document,
            bounds.Value,
            request.RequestId);
        var snapshot = new CaptureSnapshot
        {
            SelectionId = resolution?.Record.SelectionId,
            DocumentId = documentRecord.DocumentId,
            Source = source
        };

        return new CadResponse
        {
            RequestId = request.RequestId,
            Status = "completed",
            Message = regionBounds.HasValue
                ? "Captured window region."
                : $"Captured {resolution!.ObjectIds.Count} entity/ies.",
            ResultJson = WireJson.Serialize(snapshot),
            FilePath = capture.Path,
            FileMimeType = "application/pdf",
            FileName = Path.GetFileName(capture.Path)
        };
    }

    private static CadResponse CancelledCapture(CadRequest request, string message) =>
        new CadResponse
        {
            RequestId = request.RequestId,
            Status = "cancelled_by_user",
            Message = message
        };

    private static CadResponse FailedCapture(
        CadRequest request,
        string status,
        string message) =>
        new CadResponse
        {
            RequestId = request.RequestId,
            Status = status,
            Message = message
        };

    private static Extents3d? GetBounds(
        Document document,
        IReadOnlyList<ObjectId> objectIds)
    {
        Extents3d? bounds = null;
        using (var transaction = document.Database.TransactionManager.StartTransaction())
        {
            foreach (var objectId in objectIds)
            {
                var entity = transaction.GetObject(objectId, OpenMode.ForRead, false) as Entity;
                if (entity == null || !TryGetExtents(entity, out var extents))
                {
                    continue;
                }

                if (bounds.HasValue)
                {
                    var current = bounds.Value;
                    current.AddExtents(extents);
                    bounds = current;
                }
                else
                {
                    bounds = extents;
                }
            }
        }

        return bounds;
    }

    private CadResponse BuildResponse(
        CadRequest request,
        DocumentRecord documentRecord,
        SelectionResolution resolution,
        string selectionMode,
        SelectionRegistry selectionRegistry)
    {
        var document = documentRecord.Document;
        var objectIds = resolution.ObjectIds;
        var snapshot = new SelectionSnapshot
        {
            SelectionMode = selectionMode,
            EntityCount = resolution.Record.Handles.Count,
            DrawingUnits = ReadDrawingUnits(),
            SelectionId = resolution.Record.SelectionId,
            SelectionPath = selectionRegistry.GetSnapshotPath(resolution.Record.SelectionId),
            DocumentId = documentRecord.DocumentId,
            Revision = resolution.Record.Revision,
            Label = resolution.Record.Label,
            MissingHandles = resolution.MissingHandles.ToList(),
            MaxEntities = request.MaxEntities
        };

        Extents3d? aggregateBounds = null;
        using (var transaction = document.Database.TransactionManager.StartTransaction())
        {
            var serializedCount = 0;
            foreach (var objectId in objectIds)
            {
                var entity = transaction.GetObject(objectId, OpenMode.ForRead, false) as Entity;
                if (entity == null)
                {
                    continue;
                }

                snapshot.LiveEntityCount++;
                IncrementCount(snapshot.EntityCountsByType, entity.GetRXClass().DxfName);
                IncrementCount(snapshot.EntityCountsByLayer, entity.Layer);

                if (serializedCount < Math.Max(1, request.MaxEntities))
                {
                    var entitySnapshot = CreateEntitySnapshot(
                        entity,
                        document.Database,
                        transaction,
                        request.IncludeGeometry,
                        request.IncludeProperties);
                    snapshot.Entities.Add(entitySnapshot);
                    serializedCount++;
                }

                if (TryGetExtents(entity, out var extents))
                {
                    if (aggregateBounds.HasValue)
                    {
                        var current = aggregateBounds.Value;
                        current.AddExtents(extents);
                        aggregateBounds = current;
                    }
                    else
                    {
                        aggregateBounds = extents;
                    }
                }
            }
        }

        snapshot.ReturnedEntityCount = snapshot.Entities.Count;
        snapshot.OmittedEntityCount =
            Math.Max(0, snapshot.LiveEntityCount - snapshot.ReturnedEntityCount);
        snapshot.Truncated = snapshot.OmittedEntityCount > 0;
        // Keep the full per-entity details on disk (sel_*.json); the MCP
        // summary layer is responsible for hiding details when truncated.
        snapshot.EntityCountsByType = SortCounts(snapshot.EntityCountsByType);
        snapshot.EntityCountsByLayer = SortCounts(snapshot.EntityCountsByLayer);
        if (aggregateBounds.HasValue)
        {
            snapshot.BoundsWcs = ToBounds(aggregateBounds.Value);
        }

        PdfPlotCapture? capture = null;
        if ((request.IncludePdf || request.IncludePng) && aggregateBounds.HasValue)
        {
            capture = _pdfPlotter.Plot(
                document,
                aggregateBounds.Value,
                request.RequestId);
            snapshot.PdfGenerated = true;
            snapshot.PdfPath = capture.Path;
            snapshot.PdfBytes = capture.Bytes.Length;
            snapshot.PdfDevice = capture.Device;
            snapshot.PdfMedia = capture.Media;
            snapshot.PdfWindowDcs = new[]
            {
                capture.Window.MinPoint.X,
                capture.Window.MinPoint.Y,
                capture.Window.MaxPoint.X,
                capture.Window.MaxPoint.Y
            };
        }

        return new CadResponse
        {
            RequestId = request.RequestId,
            Status = "completed",
            Message =
                $"Selection {resolution.Record.SelectionId} contains " +
                $"{objectIds.Count} live entities.",
            ResultJson = WireJson.Serialize(snapshot),
            FilePath = capture?.Path,
            FileMimeType = capture == null ? null : "application/pdf",
            FileName = capture == null
                ? null
                : System.IO.Path.GetFileName(capture.Path)
        };
    }

    private static void IncrementCount(
        IDictionary<string, int> counts,
        string? key)
    {
        var normalized = string.IsNullOrWhiteSpace(key) ? "(unnamed)" : key!;
        counts.TryGetValue(normalized, out var current);
        counts[normalized] = current + 1;
    }

    private static Dictionary<string, int> SortCounts(
        IDictionary<string, int> counts) =>
        counts
            .OrderByDescending(item => item.Value)
            .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                item => item.Key,
                item => item.Value,
                StringComparer.OrdinalIgnoreCase);

    private static SelectionAcquireResult AcquireSelection(Editor editor, CadRequest request)
    {
        var prompt = string.IsNullOrWhiteSpace(request.Prompt)
            ? "请选择需要 AI 理解的区域或实体"
            : request.Prompt;
        var mode = (request.SelectionMode ?? "user_choice").ToLowerInvariant();

        if (mode == "window" || mode == "crossing")
        {
            var first = editor.GetPoint("\n" + prompt + "：指定第一个角点");
            if (first.Status != PromptStatus.OK)
            {
                return new SelectionAcquireResult(first.Status, null);
            }

            var cornerOptions = new PromptCornerOptions("\n指定另一个角点", first.Value);
            var second = editor.GetCorner(cornerOptions);
            if (second.Status != PromptStatus.OK)
            {
                return new SelectionAcquireResult(second.Status, null);
            }

            var result = mode == "window"
                ? editor.SelectWindow(first.Value, second.Value)
                : editor.SelectCrossingWindow(first.Value, second.Value);
            return new SelectionAcquireResult(result.Status, result.Value);
        }

        var options = new PromptSelectionOptions
        {
            MessageForAdding = "\n" + prompt + "：",
            MessageForRemoval = "\n从 AI 检查范围中移除实体："
        };
        var selection = editor.GetSelection(options);
        return new SelectionAcquireResult(selection.Status, selection.Value);
    }

    private static SelectionAcquireResult AcquirePreselection(Editor editor)
    {
        var selection = editor.SelectImplied();
        return new SelectionAcquireResult(selection.Status, selection.Value);
    }

    private static EntitySnapshot CreateEntitySnapshot(
        Entity entity,
        Database database,
        Transaction transaction,
        bool includeGeometry,
        bool includeProperties)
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
            if (!string.IsNullOrWhiteSpace(entity.Linetype))
            {
                snapshot.Properties["linetype_scale"] = Number(entity.LinetypeScale);
            }
        }

        if (!includeGeometry)
        {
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

                break;
            }
            case ProxyEntity proxy:
                snapshot.Properties["proxy"] = "true";
                snapshot.Properties["original_class_name"] =
                    proxy.OriginalClassName ?? string.Empty;
                snapshot.Properties["application_description"] =
                    proxy.ApplicationDescription ?? string.Empty;
                break;
        }

        return snapshot;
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

    private static bool TryGetExtents(Entity entity, out Extents3d extents)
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

    private static BoundsSnapshot ToBounds(Extents3d extents) =>
        new BoundsSnapshot
        {
            Min = Point(extents.MinPoint),
            Max = Point(extents.MaxPoint)
        };

    private static double[] Point(Point3d point) => new[] { point.X, point.Y, point.Z };

    private static string PointText(Point3d point) =>
        string.Join(",", Point(point).Select(Number));

    private static string VectorText(Vector3d vector) =>
        string.Join(",", new[] { vector.X, vector.Y, vector.Z }.Select(Number));

    private static string Number(double value) =>
        value.ToString("G17", CultureInfo.InvariantCulture);

    private static string ReadDrawingUnits()
    {
        try
        {
            return Convert.ToString(
                       CadApplication.GetSystemVariable("INSUNITS"),
                       CultureInfo.InvariantCulture)
                   ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private sealed class SelectionAcquireResult
    {
        public SelectionAcquireResult(PromptStatus status, SelectionSet? selection)
        {
            Status = status;
            Selection = selection;
        }

        public PromptStatus Status { get; }

        public SelectionSet? Selection { get; }
    }

    private sealed class SelectionPromptTimeout : IDisposable
    {
        private const uint WmKeyDown = 0x0100;
        private const uint WmKeyUp = 0x0101;
        private static readonly IntPtr EscapeKey = new IntPtr(0x1B);
        private readonly System.Threading.Timer? _timer;
        // 0 = active, 1 = expired, 2 = completed/disposed.
        private int _state;

        public SelectionPromptTimeout(int timeoutMilliseconds)
        {
            if (timeoutMilliseconds > 0)
            {
                _timer = new System.Threading.Timer(
                    CancelSelection,
                    null,
                    timeoutMilliseconds,
                    Timeout.Infinite);
            }
        }

        public bool IsExpired => Volatile.Read(ref _state) == 1;

        public void Dispose()
        {
            Interlocked.CompareExchange(ref _state, 2, 0);
            _timer?.Dispose();
        }

        private void CancelSelection(object? state)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return;
            }

            var window = Process.GetCurrentProcess().MainWindowHandle;
            if (window == IntPtr.Zero)
            {
                PluginLog.Write(
                    "Selection timeout elapsed, but the ZWCAD window handle was unavailable.");
                return;
            }

            PostMessage(window, WmKeyDown, EscapeKey, IntPtr.Zero);
            PostMessage(window, WmKeyUp, EscapeKey, IntPtr.Zero);
            PluginLog.Write("Selection timeout elapsed; Escape was posted to ZWCAD.");
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(
            IntPtr window,
            uint message,
            IntPtr wParam,
            IntPtr lParam);
    }
}
