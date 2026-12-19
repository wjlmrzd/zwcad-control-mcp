using System;
using System.Collections.Generic;
using System.Linq;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;

namespace Zwcad.ControlMcp.Plugin.Tools;

/// <summary>
/// query_region: bounding-box + layer/type filtered drill-down over the
/// current space. Only entities whose GeometricExtents intersect the bbox get
/// deep-serialized, keeping large basemap scans fast.
/// </summary>
internal static class RegionQuery
{
    public static Dictionary<string, object?> Query(
        Document document,
        Transaction transaction,
        JsonArgs args)
    {
        var db = document.Database;
        var bbox = args.GetPoint("bbox");
        var layers = new HashSet<string>(
            args.GetStringList("layers"),
            StringComparer.OrdinalIgnoreCase);
        var entityTypes = new HashSet<string>(
            args.GetStringList("entity_types").Select(item => item.ToUpperInvariant()),
            StringComparer.OrdinalIgnoreCase);
        var skipFrozenOrOff = args.GetBool("skip_frozen_or_off", true);
        var mode = (args.GetString("mode", "summary") ?? "summary").ToLowerInvariant();
        if (mode != "summary" && mode != "detail")
        {
            throw new ToolException(
                "invalid_arguments",
                "'mode' must be 'summary' or 'detail'.");
        }

        var offset = Math.Max(0, args.GetInt("offset", 0));
        var limit = args.GetInt("limit", 200);
        limit = Math.Max(1, Math.Min(2000, limit));
        var includeProxyGeometry = args.GetBool("include_proxy_geometry", false);

        var layerStates = ReadLayerStates(transaction, db);
        var spaceId = db.CurrentSpaceId;
        var spaceRecord = (BlockTableRecord)transaction.GetObject(
            spaceId,
            OpenMode.ForRead);
        string spaceName;
        try
        {
            spaceName = string.Equals(
                spaceRecord.Name,
                "*Model_Space",
                StringComparison.OrdinalIgnoreCase)
                ? "Model"
                : spaceRecord.Name;
        }
        catch
        {
            spaceName = spaceRecord.Name ?? string.Empty;
        }

        var countsByLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var countsByType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var matched = new List<Entity>();
        var hasBbox = bbox != null && bbox.Length >= 4;
        var bboxMinX = hasBbox ? Math.Min(bbox![0], bbox[2]) : double.NegativeInfinity;
        var bboxMaxX = hasBbox ? Math.Max(bbox[0], bbox[2]) : double.PositiveInfinity;
        var bboxMinY = hasBbox ? Math.Min(bbox[1], bbox[3]) : double.NegativeInfinity;
        var bboxMaxY = hasBbox ? Math.Max(bbox[1], bbox[3]) : double.PositiveInfinity;

        foreach (ObjectId entityId in spaceRecord)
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

            if (entity == null || entity.IsErased)
            {
                continue;
            }

            if (layers.Count > 0 && !layers.Contains(entity.Layer))
            {
                continue;
            }

            if (skipFrozenOrOff &&
                layerStates.TryGetValue(entity.Layer, out var state) &&
                (state.IsOff || state.IsFrozen))
            {
                continue;
            }

            if (entityTypes.Count > 0 && !MatchesEntityType(entity, entityTypes))
            {
                continue;
            }

            if (hasBbox)
            {
                if (!EntitySerializer.TryGetExtents(entity, out var extents))
                {
                    continue;
                }

                if (extents.MaxPoint.X < bboxMinX ||
                    extents.MinPoint.X > bboxMaxX ||
                    extents.MaxPoint.Y < bboxMinY ||
                    extents.MinPoint.Y > bboxMaxY)
                {
                    continue;
                }
            }

            matched.Add(entity);
            var typeName = EntitySerializerTypeKey(entity);
            Increment(countsByLayer, entity.Layer);
            Increment(countsByType, typeName);
        }

        var result = new Dictionary<string, object?>
        {
            ["kind"] = "region_query",
            ["mode"] = mode,
            ["space"] = spaceName,
            ["bbox"] = hasBbox ? new[] { bboxMinX, bboxMinY, bboxMaxX, bboxMaxY } : null,
            ["total"] = matched.Count,
            ["counts_by_layer"] = SortCounts(countsByLayer),
            ["counts_by_type"] = SortCounts(countsByType)
        };

        if (mode == "detail")
        {
            var page = matched.Skip(offset).Take(limit).ToList();
            var entities = new List<EntitySnapshot>();
            foreach (var entity in page)
            {
                try
                {
                    entities.Add(EntitySerializer.Create(
                        entity,
                        db,
                        transaction,
                        includeGeometry: true,
                        includeProperties: true,
                        includeProxyGeometry: includeProxyGeometry));
                }
                catch
                {
                    // A single malformed entity must not abort the query.
                }
            }

            result["offset"] = offset;
            result["limit"] = limit;
            result["returned"] = entities.Count;
            result["has_more"] = offset + entities.Count < matched.Count;
            result["entities"] = entities;
        }

        return result;
    }

    private static bool MatchesEntityType(Entity entity, HashSet<string> types)
    {
        var dxf = (entity.GetRXClass().DxfName ?? string.Empty).ToUpperInvariant();
        if (types.Contains(dxf))
        {
            return true;
        }

        if (entity is Dimension && types.Contains("DIMENSION"))
        {
            return true;
        }

        if (entity is BlockReference && types.Contains("INSERT"))
        {
            return true;
        }

        if (entity is MLeader && types.Contains("MLEADER"))
        {
            return true;
        }

        if (entity is Table &&
            (types.Contains("TABLE") || types.Contains("ACAD_TABLE")))
        {
            return true;
        }

        if (entity is Polyline)
        {
            var polylineType = entity.GetRXClass().DxfName;
            if (types.Contains(polylineType) ||
                types.Contains("LWPOLYLINE") ||
                types.Contains("POLYLINE"))
            {
                return true;
            }
        }

        if ((entity is ProxyEntity || entity.IsAProxy) &&
            (types.Contains("PROXY") || types.Contains("ACAD_PROXY_ENTITY")))
        {
            return true;
        }

        return false;
    }

    private static string EntitySerializerTypeKey(Entity entity)
    {
        if (entity is Dimension)
        {
            return "DIMENSION";
        }

        if (entity is BlockReference)
        {
            return "INSERT";
        }

        if (entity is MLeader)
        {
            return "MLEADER";
        }

        if (entity is Polyline)
        {
            return "LWPOLYLINE";
        }

        if (entity is Table)
        {
            return "TABLE";
        }

        if (entity is ProxyEntity || entity.IsAProxy)
        {
            return "PROXY";
        }

        return (entity.GetRXClass().DxfName ?? "UNKNOWN").ToUpperInvariant();
    }

    private static Dictionary<string, LayerState> ReadLayerStates(
        Transaction transaction,
        Database database)
    {
        var result = new Dictionary<string, LayerState>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var layerTable = (LayerTable)transaction.GetObject(
                database.LayerTableId,
                OpenMode.ForRead);
            foreach (ObjectId layerId in layerTable)
            {
                var layer = transaction.GetObject(layerId, OpenMode.ForRead, false)
                    as LayerTableRecord;
                if (layer?.Name != null)
                {
                    result[layer.Name] = new LayerState(layer.IsOff, layer.IsFrozen);
                }
            }
        }
        catch
        {
            // Layer state filtering is best-effort.
        }

        return result;
    }

    private static void Increment(Dictionary<string, int> counts, string key)
    {
        var normalized = string.IsNullOrWhiteSpace(key) ? "(unnamed)" : key;
        counts.TryGetValue(normalized, out var current);
        counts[normalized] = current + 1;
    }

    private static Dictionary<string, int> SortCounts(Dictionary<string, int> counts) =>
        counts
            .OrderByDescending(item => item.Value)
            .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                item => item.Key,
                item => item.Value,
                StringComparer.OrdinalIgnoreCase);

    private sealed class LayerState
    {
        public LayerState(bool isOff, bool isFrozen)
        {
            IsOff = isOff;
            IsFrozen = isFrozen;
        }

        public bool IsOff { get; }
        public bool IsFrozen { get; }
    }
}